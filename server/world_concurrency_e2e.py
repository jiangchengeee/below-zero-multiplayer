#!/usr/bin/env python3
"""Real-process concurrent independent entity writes and shared-entity leases."""

from __future__ import annotations

import argparse
import concurrent.futures
import datetime as dt
import json
import shutil
import subprocess
import tempfile
import threading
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

TOPOLOGY_CHAIN = "MgpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdlCUEJLQltYWluOkEK"
TOPOLOGY_SPLIT = "MgpTCUEJbWFpbgktCS0JbWFpbjpBClMJQglzdG9yYWdlCS0JLQltb2Q6Qgo"


def wait_mutation_denied(client: WorldClient, entity: str) -> None:
    message = client.wait_for({"LEASE_DENIED", "WORLD_ERROR"})
    if message[0] != "LEASE_DENIED" or message[1] != "mutation" \
            or message[2] != entity or message[3] not in {"busy", "not_owned"}:
        raise RuntimeError(
            f"{client.name}: stale mutation was not denied: {message}")


def join(client: WorldClient, world_id: str, owner: bool) -> None:
    client.send("POS", "0", "0", "0", "0", "0")
    client.send("WORLD_OPEN" if owner else "WORLD_JOIN", world_id)
    opened = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
    if opened[0] == "WORLD_ERROR":
        raise RuntimeError(f"{client.name}: world entry failed {opened}")
    client.send("WORLD_RESTORE_REQ", world_id)
    collect_restore(client, world_id)
    client.send("INWORLD")


def seed_containers(host: WorldClient, count: int) -> None:
    generation = "concurrency-seed"
    host.send("CONT_SYNC_BEGIN", generation)
    host.wait_for(
        {"CONT_SYNC_BEGIN", "WORLD_ERROR"},
        predicate=lambda message: message[0] == "WORLD_ERROR"
        or message[2] == generation,
    )
    for index in range(count):
        source = f"source-{index}"
        destination = f"dest-{index}"
        host.send(
            "CONT_SYNC", source, generation, 0, 1,
            f"item-{index}", 42 + index, "",
        )
        host.wait_for(
            {"CONT_SYNC", "WORLD_ERROR"},
            predicate=lambda message, source=source: message[0] == "WORLD_ERROR"
            or message[2] == source,
        )
        host.send(
            "CONT_SYNC", destination, generation, 0, 1,
            f"filler-{index}", 50 + index, "",
        )
        host.wait_for(
            {"CONT_SYNC", "WORLD_ERROR"},
            predicate=lambda message, destination=destination:
            message[0] == "WORLD_ERROR" or message[2] == destination,
        )
    host.send("CONT_SYNC_END", generation)


def acquire_one(client: WorldClient, entity: str, barrier: threading.Barrier) -> list[str]:
    client.lease_sequence += 1
    request_id = f"{client.name}-shared-{client.lease_sequence}"
    barrier.wait()
    client.send("LEASE_ACQUIRE", request_id, entity, "transient", 3000)
    return client.wait_for(
        {"LEASE_GRANTED", "LEASE_DENIED"},
        predicate=lambda message: message[1] == request_id,
    )


def run(binary: Path, work: Path, port: int) -> dict:
    root = work / "worlds"
    root.mkdir()
    server = start_server(binary, root, port, work / "server.log")
    clients: list[WorldClient] = []
    overflow: WorldClient | None = None
    replacement: WorldClient | None = None
    try:
        host = WorldClient(
            "127.0.0.1", port, "client-0",
            "anon:00000000000000000000000000000031")
        clients.append(host)
        host.send("WORLD_CREATE", "Concurrency World", 4)
        created = host.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
        if created[0] == "WORLD_ERROR":
            raise RuntimeError(f"create failed: {created[1:]}")
        world_id = created[1]
        upload_base(host, world_id, port, b"concurrency-base")
        join(host, world_id, True)
        seed_containers(host, 4)
        for index in range(1, 4):
            client = WorldClient(
                "127.0.0.1", port, f"client-{index}",
                f"anon:{index + 32:032x}")
            clients.append(client)
            join(client, world_id, False)

        overflow = WorldClient(
            "127.0.0.1", port, "overflow",
            "anon:00000000000000000000000000000044")
        overflow.send("WORLD_JOIN", world_id)
        full = overflow.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if full[0] != "WORLD_ERROR" or full[2] != "session_full":
            raise RuntimeError(f"fifth client was not rejected full: {full}")
        overflow.close()
        overflow = None

        barrier = threading.Barrier(len(clients))

        def write_independent(index: int, client: WorldClient) -> dict:
            machine_uid = f"filtration-concurrent-{index}"
            machine = "basemachine:" + machine_uid
            creature = f"creature:concurrent-{index}"
            fire = f"fire:fire-concurrent-{index}"
            source = f"container:source-{index}"
            destination = f"container:dest-{index}"
            barrier.wait()
            client.acquire_simulation(machine)
            client.acquire_lease(machine)
            client.send(
                "ENTITY_FIELDS", "basemachine", machine_uid,
                "kind", "filtration",
                "water_time", str(100 + index),
                "salt_time", str(200 + index),
            )
            try:
                machine_echo = client.wait_for(
                    {"ENTITY_FIELDS", "WORLD_ERROR"},
                    predicate=lambda message: message[0] == "WORLD_ERROR"
                    or (message[1] == str(client.player_id)
                        and message[2] == "basemachine"
                        and message[3] == machine_uid),
                    timeout=5,
                )
            except RuntimeError as exc:
                raise RuntimeError(
                    f"machine {index} echo timeout; pending={client.pending[:10]}"
                ) from exc
            if machine_echo[0] == "WORLD_ERROR":
                raise RuntimeError(f"machine {index}: {machine_echo}")

            client.acquire_simulation(creature)
            client.acquire_lease(creature)
            client.send(
                "ENTITY_FIELDS", "creature", f"concurrent-{index}",
                "health", "0.75", "maxhealth", "100", "dead", "0",
                "aggression", "0.25", "action", "patrol",
                "home_x", str(index), "home_y", "-2", "home_z", "3",
            )
            creature_echo = client.wait_for(
                {"ENTITY_FIELDS", "WORLD_ERROR"},
                predicate=lambda message: message[0] == "WORLD_ERROR"
                or (message[1] == str(client.player_id)
                    and message[2] == "creature"
                    and message[3] == f"concurrent-{index}"),
            )
            if creature_echo[0] == "WORLD_ERROR":
                raise RuntimeError(f"creature {index}: {creature_echo}")

            client.acquire_lease(fire)
            client.send(
                "ENTITY_FIELDS", "fire", f"fire-concurrent-{index}",
                "health", "0.6", "active", "1",
            )
            fire_echo = client.wait_for(
                {"ENTITY_FIELDS", "WORLD_ERROR"},
                predicate=lambda message: message[0] == "WORLD_ERROR"
                or (message[1] == str(client.player_id)
                    and message[2] == "fire"
                    and message[3] == f"fire-concurrent-{index}"),
            )
            if fire_echo[0] == "WORLD_ERROR":
                raise RuntimeError(f"fire {index}: {fire_echo}")

            client.acquire_lease(source)
            client.acquire_lease(destination)
            client.send("CONT_MOVE", f"item-{index}",
                        f"dest-{index}", 42 + index)
            move_echo = client.wait_for(
                {"CONT_MOVE", "LEASE_DENIED", "WORLD_ERROR"},
                predicate=lambda message: message[0] != "CONT_MOVE"
                or message[1] == str(client.player_id),
            )
            if move_echo[0] != "CONT_MOVE":
                raise RuntimeError(f"container {index}: {move_echo}")
            return {
                "index": index,
                "machine": machine_uid,
                "container_move": move_echo[0],
            }

        started = time.monotonic()
        with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
            futures = [
                pool.submit(write_independent, index, client)
                for index, client in enumerate(clients)
            ]
            results = [future.result(timeout=20) for future in futures]
        concurrent_seconds = time.monotonic() - started

        shared = "container:shared-race"
        race_barrier = threading.Barrier(2)
        with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
            race = [
                pool.submit(acquire_one, clients[0], shared, race_barrier),
                pool.submit(acquire_one, clients[1], shared, race_barrier),
            ]
            responses = [future.result(timeout=10) for future in race]
        granted = [item for item in responses if item[0] == "LEASE_GRANTED"]
        denied = [item for item in responses if item[0] == "LEASE_DENIED"]
        if len(granted) != 1 or len(denied) != 1 or denied[0][3] != "busy":
            raise RuntimeError(f"shared lease race = {responses}")
        winner_index = 0 if responses[0][0] == "LEASE_GRANTED" else 1
        loser_index = 1 - winner_index
        clients[winner_index].release_lease(shared)
        time.sleep(0.1)
        clients[loser_index].acquire_lease(shared)
        clients[loser_index].release_lease(shared)

        # A late writer from the old lease epoch must not overwrite the new
        # holder. Cover plain entity fields and machine authority.
        stale_machine = "basemachine:stale-machine"
        stale_machine_uid = "stale-machine"
        clients[0].acquire_simulation(stale_machine)
        clients[0].acquire_lease(stale_machine)
        clients[0].send(
            "ENTITY_FIELDS", "basemachine", stale_machine_uid,
            "kind", "filtration", "water_time", "1",
        )
        clients[0].wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            predicate=lambda message: message[0] == "WORLD_ERROR"
            or (message[2] == "basemachine"
                and message[3] == stale_machine_uid),
        )
        clients[0].release_simulation(stale_machine)
        clients[0].release_lease(stale_machine)
        time.sleep(0.1)
        clients[1].acquire_simulation(stale_machine)
        clients[1].acquire_lease(stale_machine)
        clients[1].send(
            "ENTITY_FIELDS", "basemachine", stale_machine_uid,
            "water_time", "2",
        )
        clients[1].wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            predicate=lambda message: message[0] == "WORLD_ERROR"
            or (message[1] == str(clients[1].player_id)
                and message[2] == "basemachine"
                and message[3] == stale_machine_uid),
        )
        clients[0].send(
            "ENTITY_FIELDS", "basemachine", stale_machine_uid,
            "water_time", "999",
        )
        wait_mutation_denied(clients[0], stale_machine)

        stale_creature = "creature:stale-epoch"
        clients[0].acquire_simulation(stale_creature)
        clients[0].acquire_lease(stale_creature)
        clients[0].send(
            "ENTITY_FIELDS", "creature", "stale-epoch",
            "health", "0.8", "maxhealth", "100", "dead", "0",
        )
        clients[0].wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            predicate=lambda message: message[0] == "WORLD_ERROR"
            or message[2] == "creature",
        )
        clients[0].release_simulation(stale_creature)
        clients[0].release_lease(stale_creature)
        time.sleep(0.1)
        clients[1].acquire_simulation(stale_creature)
        clients[1].acquire_lease(stale_creature)
        clients[1].send(
            "ENTITY_FIELDS", "creature", "stale-epoch", "health", "0.3",
        )
        clients[1].wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            predicate=lambda message: message[0] == "WORLD_ERROR"
            or (message[1] == str(clients[1].player_id)
                and message[2] == "creature"
                and message[3] == "stale-epoch"),
        )
        clients[0].simulation_sequence += 1
        stale_renew = f"{clients[0].name}-stale-renew-{clients[0].simulation_sequence}"
        clients[0].send("SIM_RENEW", stale_renew, stale_creature, "12000")
        denied_renew = clients[0].wait_for(
            {"SIM_GRANTED", "SIM_DENIED"},
            predicate=lambda message: message[1] == stale_renew,
        )
        if denied_renew[0] != "SIM_DENIED" or denied_renew[3] != "not_owner":
            raise RuntimeError(f"stale simulation renewal = {denied_renew}")
        clients[0].send(
            "ENTITY_FIELDS", "creature", "stale-epoch", "health", "0.1",
        )
        wait_mutation_denied(clients[0], stale_creature)

        clients[0].acquire_lease("seatrucktopology:world")
        clients[0].send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", TOPOLOGY_CHAIN,
        )
        clients[0].wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            predicate=lambda message: message[0] == "WORLD_ERROR"
            or (message[2] == "seatrucktopology" and message[5] == "1"),
        )
        clients[0].release_lease("seatrucktopology:world")
        time.sleep(0.1)
        clients[1].acquire_lease("seatrucktopology:world")
        clients[1].send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", TOPOLOGY_SPLIT,
        )
        clients[1].wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            predicate=lambda message: message[0] == "WORLD_ERROR"
            or (message[1] == str(clients[1].player_id)
                and message[2] == "seatrucktopology"
                and message[5] == "2"),
        )
        clients[0].send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", TOPOLOGY_CHAIN,
        )
        wait_mutation_denied(clients[0], "seatrucktopology:world")

        host.send("POS", "0", "0", "0", "0", "0")
        host.send("WORLD_RESTORE_REQ", world_id)
        restored = collect_restore(host, world_id)
        for index in range(4):
            if f"fire|fire-concurrent-{index}" not in restored.durable_entities:
                raise RuntimeError(f"fire {index} missing from restore")
            if f"basemachine|filtration-concurrent-{index}" not in restored.durable_entities:
                raise RuntimeError(f"machine {index} missing from restore")
            if f"creature|concurrent-{index}" not in restored.durable_entities:
                raise RuntimeError(f"creature {index} missing from restore")
            items = restored.container_items(f"dest-{index}")
            if not any(item[0] == f"item-{index}" for item in items):
                raise RuntimeError(f"container move {index} missing from restore")
        restored_machine = restored.durable_entities.get(
            f"basemachine|{stale_machine_uid}", {})
        restored_creature = restored.durable_entities.get(
            "creature|stale-epoch", {})
        restored_topology = restored.durable_entities.get(
            "seatrucktopology|world", {})
        if restored_machine.get("water_time") != "2":
            raise RuntimeError(f"stale machine overwrote state: {restored_machine}")
        if restored_creature.get("health") != "0.3":
            raise RuntimeError(f"stale creature overwrote state: {restored_creature}")
        if restored_topology.get("generation") != "2":
            raise RuntimeError(f"stale topology overwrote state: {restored_topology}")

        # A departed member frees one slot. A fresh identity can enter and
        # restore all P2 state without inheriting the old connection cache.
        clients[3].close()
        time.sleep(0.15)
        replacement = WorldClient(
            "127.0.0.1", port, "replacement",
            clients[3].identity)
        join(replacement, world_id, False)
        replacement.send("WORLD_RESTORE_REQ", world_id)
        rejoined = collect_restore(replacement, world_id)
        if (
            "basemachine|filtration-concurrent-3"
            not in rejoined.durable_entities
            or "creature|concurrent-3" not in rejoined.durable_entities
            or "fire|fire-concurrent-3" not in rejoined.durable_entities
        ):
            raise RuntimeError("replacement did not restore departed member P2 state")
        if not any(
            item[0] == "item-3"
            for item in rejoined.container_items("dest-3")
        ):
            raise RuntimeError("replacement did not restore departed container move")

        host.send("WORLD_CLOSE", world_id)
        closed = host.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        if closed[0] != "WORLD_CLOSED":
            raise RuntimeError(f"close failed: {closed}")
        return {
            "ok": True,
            "world_id": world_id,
            "concurrent_clients": 4,
            "concurrent_duration_seconds": round(concurrent_seconds, 3),
            "independent_writes": results,
            "restored_revision": restored.revision,
            "shared_lease_race": {
                "granted": 1,
                "denied_busy": 1,
                "loser_acquired_after_release": True,
            },
            "stale_epoch": {
                "machine_late_write_denied": True,
                "creature_renew_denied_not_owner": True,
                "creature_late_write_denied": True,
                "topology_late_write_denied": True,
                "restored_machine_water": restored_machine.get("water_time"),
                "restored_creature_health": restored_creature.get("health"),
                "restored_topology_generation": restored_topology.get("generation"),
            },
            "room_capacity": {
                "fifth_client_error": full[2],
                "departed_member_rejoined_after_disconnect": True,
                "p2_state_restored_for_replacement": True,
            },
            "recorded_at": dt.datetime.now(dt.timezone.utc).isoformat(),
        }
    finally:
        for client in clients:
            client.close()
        if overflow is not None:
            overflow.close()
        if replacement is not None:
            replacement.close()
        stop_server(server)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keep", action="store_true")
    args = parser.parse_args()
    work = Path(tempfile.mkdtemp(prefix="bzm-concurrency-"))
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
